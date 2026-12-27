using UnityEngine;

/// <summary>Authored initial balances and character upgrade growth; player-owned amounts are stored separately in PlayerData.</summary>
[CreateAssetMenu(menuName = "Game/Player Economy", fileName = "PlayerEconomyConfig")]
public sealed class PlayerEconomyConfig : ScriptableObject
{
    /// <summary>Existing new-account Gold default.</summary>
    [Min(0)] public int InitialGold;
    /// <summary>Existing new-account Diamond default; not a substitute for upgrade currencies A/B.</summary>
    [Min(0)] public int InitialDiamond;
    /// <summary>Highest account level of a character.</summary>
    [Min(1)] public int CharacterMaxLevel = 20;
    /// <summary>Stat multiplier a character gains per account level (0.1 = 10%).</summary>
    [Min(0f)] public float CharacterMultiplierPerLevel = .1f;
    /// <summary>Team stat bonus per chief level (0.02 = 2%). Battle multiplies unit attack and food by it (AlphanActiveSkill.LevelStatBonus).</summary>
    [Min(0f)] public float ChiefBonusPerLevel = .02f;

    // Chart values (DEV_/LIVE_OutgameBalance) once installed, otherwise the bundled fields above (TODO G12).
    public int CurrentInitialGold => GGD.BackendCharts.OutgameBalance.Integer(GGD.BackendCharts.OutgameBalance.EconomyInitialGold, InitialGold);
    public int CurrentInitialDiamond => GGD.BackendCharts.OutgameBalance.Integer(GGD.BackendCharts.OutgameBalance.EconomyInitialDiamond, InitialDiamond);
}
