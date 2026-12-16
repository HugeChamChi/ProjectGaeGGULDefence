using System.Collections.Generic;

/// <summary>동일 유닛·토템·족장 종류의 모든 개체/등급에서 발생한 최종 피해 합산.</summary>
public sealed class DamageContributionEntry
{
    private readonly Queue<Hit> _recent = new Queue<Hit>();
    private decimal _recentDamage;
    private readonly UnityEngine.Sprite _portraitOverride;

    /// <summary>종류를 대표하는 유닛 데이터.</summary>
    public UnitData Unit => Source as UnitData;
    /// <summary>사라진 개체 대신 런 동안 유지하는 공격 출처 SO.</summary>
    public UnityEngine.Object Source { get; }
    /// <summary>유닛·토템·족장의 저작된 표시명.</summary>
    public string DisplayName => Source switch
    {
        UnitData unit => unit.DisplayName,
        TotemData totem => totem.DisplayName,
        ChieftainData chief => chief.DisplayName,
        _ => Source != null ? Source.name : string.Empty
    };
    /// <summary>공격 출처의 현재 아이콘.</summary>
    public UnityEngine.Sprite Portrait => Source switch
    {
        UnitData unit => _portraitOverride != null ? _portraitOverride : unit.icon,
        TotemData totem => totem.icon,
        ChieftainData chief => chief.Icon,
        _ => null
    };
    /// <summary>현재 배치된 개체 수. 피해 누적 기록과 독립이다.</summary>
    public int UnitCount { get; internal set; }
    /// <summary>누적 최종 피해. decimal 정확도를 유지한다.</summary>
    public decimal TotalDamage { get; private set; }

    internal DamageContributionEntry(UnityEngine.Object source)
    {
        Source = source;
        if (source is UnitData unit && unit.Disigman != null)
            _portraitOverride = UnityEngine.Resources.Load<UnityEngine.Sprite>("TotemBagArt/Disigmang_1");
    }
    internal void Add(decimal damage, double time)
    {
        TotalDamage += damage;
        _recentDamage += damage;
        _recent.Enqueue(new Hit(time, damage));
    }
    internal void Advance(double time, double window)
    {
        while (_recent.Count > 0 && _recent.Peek().Time <= time - window)
            _recentDamage -= _recent.Dequeue().Damage;
    }
    internal void Clear() { TotalDamage = 0m; _recentDamage = 0m; _recent.Clear(); }

    /// <summary>최근 전투 시간창의 초당 피해. 일시정지 시간은 포함하지 않는다.</summary>
    public decimal RecentDps(double combatSeconds, double window)
    {
        double duration = System.Math.Min(combatSeconds, window);
        return duration > 0 ? _recentDamage / (decimal)duration : 0m;
    }

    private readonly struct Hit
    {
        internal readonly double Time;
        internal readonly decimal Damage;
        internal Hit(double time, decimal damage) { Time = time; Damage = damage; }
    }
}
